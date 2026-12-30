using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IPop3ContentTargetStore
{
    public Task<Pop3ContentTargetAdmission> ReservePop3ContentTargetAsync(Pop3ContentTargetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePop3ScopeAccount(request.AccountId);
        ValidatePop3ScopeToken(request.ScopeToken);
        ValidatePop3ScopeToken(request.AttemptToken);
        ValidatePop3Descriptor(request.Descriptor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ExpectedAccountLifecycleVersion);
        if (!IsPop3Uidl(request.Uidl) || !IsProviderFetchIdentity(request.InitialFolderId))
            throw new ArgumentException("A bounded exact POP UIDL and destination are required.", nameof(request));
        ct.ThrowIfCancellationRequested();
        var captured = request with { Descriptor = request.Descriptor with { } };
        return ReservePop3ContentTargetCoreAsync(captured, ct);
    }

    private async Task<Pop3ContentTargetAdmission> ReservePop3ContentTargetCoreAsync(Pop3ContentTargetRequest request, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var result = await ReservePop3ContentTargetInTransactionAsync(connection, transaction, request, encoding, ct);
                    await transaction.CommitAsync(ct);
                    return result;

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

    private static async Task<Pop3ContentTargetAdmission> ReservePop3ContentTargetInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, Pop3ContentTargetRequest request,
        Encoding encoding, CancellationToken ct)
    {
        var messageId = CreatePop3MessageId(request.AccountId, request.ScopeToken,
            request.ExpectedAccountLifecycleVersion, request.Uidl, ct);
        if (await ScalarAsync<long>(connection,
            "SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE token = $token);",
            ct, transaction, ("$token", request.AttemptToken)) != 0)
        {
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets
                    WHERE token = $token AND account_id = $account AND route = 'Pop3');
                """, ct, transaction, ("$token", request.AttemptToken), ("$account", request.AccountId)) != 1)
                return new(Pop3ContentTargetAdmissionKind.RequestMismatch);
            var fetch = await ReadProviderFetchTicketAsync(connection, transaction, request.AttemptToken, encoding, ct);
            var ticket = fetch.Ticket ?? throw InvalidPop3Target();
            if (ticket.AccountId != request.AccountId || ticket.Route != ProviderContentFetchRoute.Pop3 ||
                ticket.MessageId != messageId || ticket.ProviderMessageId != request.Uidl || ticket.ImapLocation is not null)
                return new(Pop3ContentTargetAdmissionKind.RequestMismatch);
            var retained = await ReadPop3UidlTargetAsync(connection, transaction, request.AccountId, messageId, encoding, ct)
                ?? throw InvalidPop3Target();
            var scope = await ReadPop3ScopeRecordAsync(connection, transaction, request.AccountId, request.ScopeToken, encoding, ct);
            if (!MatchesPop3TargetRequest(retained, request) || !MatchesPop3RequestedScope(scope, request))
                return new(Pop3ContentTargetAdmissionKind.RequestMismatch);
            var publication = await ReadProviderContentPublicationInTransactionAsync(connection, transaction,
                request.AccountId, request.AttemptToken, ct);
            // History remains readable after retirement, move or deletion. It is
            // not a fresh admission and must not trigger another RETR.
            return new(Pop3ContentTargetAdmissionKind.RecordedAttempt, retained, ticket, Fetch: fetch, Publication: publication);
        }
        if (await ScalarAsync<long>(connection,
            "SELECT EXISTS(SELECT 1 FROM provider_content_publications WHERE fetch_token = $token);",
            ct, transaction, ("$token", request.AttemptToken)) != 0) throw InvalidPop3Target();

        var currentScope = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, request.AccountId, encoding, ct);
        if (currentScope.AccountState != Pop3ScopeAccountState.Eligible ||
            currentScope.AccountLifecycleVersion != request.ExpectedAccountLifecycleVersion ||
            currentScope.LatestScope is not { State: Pop3ScopeState.Active } active || !MatchesPop3RequestedScope(active, request))
            return new(Pop3ContentTargetAdmissionKind.ScopeMismatch);
        if (!await IsPop3FolderAsync(connection, transaction, request.AccountId, request.InitialFolderId, ct))
            return new(Pop3ContentTargetAdmissionKind.FolderMismatch);
        var target = await ReadPop3UidlTargetAsync(connection, transaction, request.AccountId, messageId, encoding, ct);
        var actualFolder = request.InitialFolderId;
        var create = target is null;
        if (target is not null)
        {
            if (!MatchesPop3TargetRequest(target, request))
                return new(target.InitialFolderId != request.InitialFolderId
                    ? Pop3ContentTargetAdmissionKind.FolderMismatch : Pop3ContentTargetAdmissionKind.IdentityConflict);
            if (await ScalarAsync<long>(connection, "SELECT EXISTS(SELECT 1 FROM messages WHERE id = $id);",
                    ct, transaction, ("$id", messageId)) == 0)
                return new(Pop3ContentTargetAdmissionKind.MissingTarget);
            if (!target.IsMessageCurrent) return new(Pop3ContentTargetAdmissionKind.IdentityConflict);
            actualFolder = await ReadPop3MessageFolderAsync(connection, transaction, target, encoding, ct) ?? string.Empty;
            if (!IsProviderFetchIdentity(actualFolder) || !await IsPop3FolderAsync(connection, transaction, request.AccountId, actualFolder, ct))
                return new(Pop3ContentTargetAdmissionKind.IdentityConflict);
        }
        else if (!await IsFreshPop3MessageSlotAsync(connection, transaction, messageId, request, ct))
            return new(Pop3ContentTargetAdmissionKind.IdentityConflict);

        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets
                WHERE account_id = $account AND message_id = $id AND is_current = 1)
              OR EXISTS(SELECT 1 FROM provider_content_publications
                WHERE message_id = $id AND account_id = $account AND state = 'Planned');
            """, ct, transaction, ("$account", request.AccountId), ("$id", messageId)) != 0)
            return new(Pop3ContentTargetAdmissionKind.RecoveryRequired);
        if (await HasPop3PendingOperationAsync(connection, transaction, request.AccountId, messageId, ct))
            return new(Pop3ContentTargetAdmissionKind.PendingLocalOperation);
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM (SELECT 1 FROM provider_content_fetch_tickets WHERE is_current = 1 LIMIT 257);
            """, ct, transaction) >= MaximumCurrentProviderFetchTickets)
            return new(Pop3ContentTargetAdmissionKind.ResourceLimit);

        if (create)
        {
            // No refusal returns below this point: any invariant failure throws,
            // rolling back the whole placeholder/target/counts/ticket transaction.
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO messages(id,account_id,folder_id,thread_id,from_address,to_json,cc_json,subject,body_preview,
                    date_utc,has_known_date,is_read,is_flagged,has_attachments,raw_mime_storage_key,plain_text_body,
                    html_body,is_body_truncated,provider_message_id,bcc_json,content_projection_status,
                    content_diagnostic_codes_json,content_publication_token)
                VALUES($id,$account,$folder,NULL,'','[]','[]','','',$date,0,0,0,0,NULL,NULL,NULL,1,$uidl,'[]',0,'[]',NULL);
                """, ct, transaction, ("$id", messageId), ("$account", request.AccountId),
                ("$folder", actualFolder), ("$date", FormatInstant(DateTimeOffset.UnixEpoch)), ("$uidl", request.Uidl));
            if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1) throw InvalidPop3Target();
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO pop3_uidl_targets(message_id,account_id,scope_token,account_lifecycle_version,uidl,
                    initial_folder_id,reserved_at_utc,is_message_current,first_publication_token,first_raw_sha256,first_raw_length)
                VALUES($id,$account,$scope,$version,$uidl,$folder,$reserved,1,NULL,NULL,NULL);
                """, ct, transaction, ("$id", messageId), ("$account", request.AccountId), ("$scope", request.ScopeToken),
                ("$version", request.ExpectedAccountLifecycleVersion), ("$uidl", request.Uidl),
                ("$folder", request.InitialFolderId), ("$reserved", FormatInstant(DateTimeOffset.UtcNow)));
            if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1) throw InvalidPop3Target();
            await ExecuteNonQueryAsync(connection, """
                UPDATE folders SET total_count = (SELECT COUNT(*) FROM messages WHERE account_id = $account AND folder_id = $folder),
                    unread_count = (SELECT COUNT(*) FROM messages WHERE account_id = $account AND folder_id = $folder AND is_read = 0)
                WHERE id = $folder AND account_id = $account;
                """, ct, transaction, ("$folder", actualFolder), ("$account", request.AccountId));
            if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1) throw InvalidPop3Target();
            target = await ReadPop3UidlTargetAsync(connection, transaction, request.AccountId, messageId, encoding, ct)
                ?? throw InvalidPop3Target();
        }
        var fetchRequest = new ProviderContentFetchRequest(request.AccountId, messageId, actualFolder,
            ProviderContentFetchRoute.Pop3, request.Uidl);
        var admission = await InspectProviderFetchTargetAsync(connection, transaction, fetchRequest, ct);
        if (admission.Kind != ProviderContentFetchAdmissionKind.Ready || admission.MessageId != messageId)
            throw InvalidPop3Target();
        var accountIncarnation = await ReadProviderFetchAccountIncarnationAsync(
            connection, transaction, request.AccountId, encoding, ct);
        var newTicket = new ProviderContentFetchTicket(request.AttemptToken, request.AccountId, messageId, actualFolder,
            ProviderContentFetchRoute.Pop3, request.Uidl, null, DateTimeOffset.UtcNow, accountIncarnation);
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO provider_content_fetch_tickets(token,account_id,message_id,folder_id,route,provider_message_id,
                imap_mailbox_path,imap_uid_validity,created_at_utc,is_current,is_cancelled,account_incarnation_id)
            VALUES($token,$account,$id,$folder,'Pop3',$uidl,NULL,NULL,$created,1,0,$incarnation);
            """, ct, transaction, ("$token", newTicket.Token), ("$account", newTicket.AccountId), ("$id", messageId),
            ("$folder", actualFolder), ("$uidl", request.Uidl), ("$created", FormatInstant(newTicket.CreatedAtUtc)),
            ("$incarnation", newTicket.AccountIncarnationId));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1) throw InvalidPop3Target();
        var observed = await ReadProviderFetchTicketAsync(connection, transaction, newTicket.Token, encoding, ct);
        if (observed.Kind != ProviderContentFetchObservationKind.Current || observed.Ticket is not { } observedTicket ||
            observedTicket != newTicket || !observedTicket.CreatedAtUtc.EqualsExact(newTicket.CreatedAtUtc)) throw InvalidPop3Target();
        return new(Pop3ContentTargetAdmissionKind.Ready, target, newTicket, create);
    }

    private static async Task<ProviderContentFetchAdmissionKind> InspectPop3TargetForFetchAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchRequest request, CancellationToken ct)
    {
        if (request.Route != ProviderContentFetchRoute.Pop3 || request.ImapLocation is not null || !IsPop3Uidl(request.ProviderMessageId))
            return ProviderContentFetchAdmissionKind.ScopeMismatch;
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        var target = await ReadPop3UidlTargetAsync(connection, transaction, request.AccountId, request.MessageIdHint, encoding, ct);
        if (target is null || !target.IsMessageCurrent || target.Uidl != request.ProviderMessageId)
            return ProviderContentFetchAdmissionKind.ScopeMismatch;
        var scope = await ReadPop3ScopeStateInTransactionAsync(connection, transaction, request.AccountId, encoding, ct);
        if (scope.AccountState != Pop3ScopeAccountState.Eligible || scope.AccountLifecycleVersion != target.AccountLifecycleVersion ||
            scope.LatestScope is not { State: Pop3ScopeState.Active } active || active.ScopeToken != target.ScopeToken ||
            active.AccountLifecycleVersion != target.AccountLifecycleVersion)
            return ProviderContentFetchAdmissionKind.ScopeMismatch;
        var folder = await ReadPop3MessageFolderAsync(connection, transaction, target, encoding, ct);
        return folder == request.FolderId && await IsPop3FolderAsync(connection, transaction, request.AccountId, request.FolderId, ct)
            ? ProviderContentFetchAdmissionKind.Ready : ProviderContentFetchAdmissionKind.ScopeMismatch;
    }

    private static Task<bool> IsPop3FolderAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string folderId, CancellationToken ct) => Pop3ExistsAsync(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM folders WHERE id = $folder AND typeof(id) = 'text'
                AND account_id = $account AND typeof(account_id) = 'text');
            """, ct, ("$folder", folderId), ("$account", accountId));

    private static async Task<bool> Pop3ExistsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken ct, params (string Name, object? Value)[] parameters) =>
        await ScalarAsync<long>(connection, sql, ct, transaction, parameters) != 0;

    private static async Task<string?> ReadPop3MessageFolderAsync(SqliteConnection connection,
        SqliteTransaction transaction, Pop3UidlTarget target, Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection,
            $"SELECT {Pop3ScopeText("folder_id")} FROM messages WHERE id = $id AND typeof(id) = 'text' " +
            "AND account_id = $account AND typeof(account_id) = 'text' AND provider_message_id = $uidl AND typeof(provider_message_id) = 'text';", transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", target.MessageId); AddParameter(command, "$account", target.AccountId); AddParameter(command, "$uidl", target.Uidl);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                var folder = ReadProviderFetchText(reader, 0, encoding);
                return IsProviderFetchIdentity(folder) ? folder : null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static Task<bool> HasPop3PendingOperationAsync(SqliteConnection connection, SqliteTransaction transaction,
        string accountId, string messageId, CancellationToken ct) => Pop3ExistsAsync(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM operation_queue
              WHERE (message_id = $id OR (account_id = $account AND
                    (message_id IS NULL OR typeof(message_id) IS NOT 'text'
                     OR length(CAST(message_id AS BLOB)) > 16384 OR length(trim(message_id)) = 0)))
                AND (account_id IS NOT $account OR typeof(status) IS NOT 'text'
                     OR status NOT IN ('completed', 'cancelled')));
            """, ct, ("$id", messageId), ("$account", accountId));

    private static async Task<bool> IsFreshPop3MessageSlotAsync(SqliteConnection connection, SqliteTransaction transaction,
        string messageId, Pop3ContentTargetRequest request, CancellationToken ct) =>
        await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE account_id = $account AND scope_token = $scope AND uidl = $uidl)
              OR EXISTS(SELECT 1 FROM messages WHERE id = $id)
              OR EXISTS(SELECT 1 FROM local_import_message_creations WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM local_import_blob_publications WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM attachments WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM mime_parts WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM message_labels WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM operation_queue WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_message_locations WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id = $id)
              OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE item_kind = 'Message' AND canonical_id = $id)
              OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE item_kind = 'Message' AND legacy_id = $id)
              OR EXISTS(SELECT 1 FROM local_import_owned_items WHERE item_kind = 'Message' AND local_id = $id);
            """, ct, transaction, ("$id", messageId), ("$account", request.AccountId),
            ("$scope", request.ScopeToken), ("$uidl", request.Uidl)) == 0;

    private static async Task<Pop3UidlTarget?> ReadPop3UidlTargetAsync(SqliteConnection connection,
        SqliteTransaction transaction, string accountId, string messageId, Encoding encoding, CancellationToken ct)
    {
        Pop3UidlTarget target;
        {
            var command = CreateCommand(connection,
                $"SELECT {Pop3ScopeText("message_id", 304, 76)}, {Pop3ScopeText("account_id")}, {Pop3ScopeText("scope_token", 128, 32)}, " +
                "CASE WHEN typeof(account_lifecycle_version) = 'integer' THEN account_lifecycle_version ELSE NULL END, " +
                $"{Pop3ScopeText("uidl", 2048, 512)}, {Pop3ScopeText("initial_folder_id")}, {Pop3ScopeText("reserved_at_utc", 256, 64)}, " +
                "CASE WHEN typeof(is_message_current) = 'integer' THEN is_message_current ELSE NULL END, " +
                $"{Pop3ScopeText("first_publication_token", 128, 32)}, typeof(first_publication_token), " +
                $"{Pop3ScopeText("first_raw_sha256", 256, 64)}, typeof(first_raw_sha256), " +
                "CASE WHEN typeof(first_raw_length) = 'integer' THEN first_raw_length ELSE NULL END, typeof(first_raw_length) " +
                "FROM pop3_uidl_targets WHERE message_id = $id AND account_id = $account;", transaction);
            await using var profilePhysical6 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$id", messageId); AddParameter(command, "$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical7 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct)) return null;
                    var id = ReadProviderFetchText(reader, 0, encoding);
                    var account = ReadProviderFetchText(reader, 1, encoding);
                    var scope = ReadProviderFetchText(reader, 2, encoding);
                    var uidl = ReadProviderFetchText(reader, 4, encoding);
                    var folder = ReadProviderFetchText(reader, 5, encoding);
                    var reserved = ReadProviderFetchText(reader, 6, encoding);
                    var firstToken = ReadProviderFetchText(reader, 8, encoding);
                    var rawHash = ReadProviderFetchText(reader, 10, encoding);
                    if (id != messageId || !IsProviderFetchIdentity(account) || account != accountId || !IsProviderFetchToken(scope) ||
                        reader.IsDBNull(3) || reader.GetInt64(3) <= 0 || !IsPop3Uidl(uidl) || !IsProviderFetchIdentity(folder) ||
                        !TryReadPop3ScopeInstant(reserved, out var at) || reader.IsDBNull(7) || reader.GetInt64(7) is not (0 or 1))
                        throw InvalidPop3Target();
                    long? length = null;
                    if (reader.GetString(9) == "null")
                    {
                        if (reader.GetString(11) != "null" || reader.GetString(13) != "null") throw InvalidPop3Target();
                    }
                    else
                    {
                        if (!IsProviderFetchToken(firstToken) || !IsPop3RawHash(rawHash) || reader.IsDBNull(12) ||
                            reader.GetInt64(12) is < 0 or > 64 * 1024 * 1024) throw InvalidPop3Target();
                        length = reader.GetInt64(12);
                    }
                    if (id != CreatePop3MessageId(account!, scope!, reader.GetInt64(3), uidl!, ct)) throw InvalidPop3Target();
                    target = new(id!, account!, scope!, reader.GetInt64(3), uidl!, folder!, at, reader.GetInt64(7) == 1,
                        firstToken, rawHash, length);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        var sourceScope = await ReadPop3ScopeRecordAsync(connection, transaction, target.AccountId, target.ScopeToken, encoding, ct);
        if (sourceScope is null || sourceScope.AccountLifecycleVersion != target.AccountLifecycleVersion) throw InvalidPop3Target();
        if (target.FirstPublicationToken is null)
        {
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM provider_content_publications
                    WHERE message_id = $id AND account_id = $account AND state = 'Committed' AND route = 'Pop3');
                """, ct, transaction, ("$id", target.MessageId), ("$account", target.AccountId)) != 0) throw InvalidPop3Target();
        }
        else if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_publications p
                JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
                WHERE p.fetch_token = $token AND p.account_id = $account AND p.message_id = $id
                  AND p.route = 'Pop3' AND p.provider_message_id = $uidl AND p.state = 'Committed'
                  AND p.imap_mailbox_path IS NULL AND p.imap_uid_validity IS NULL
                  AND b.kind = 'RawMime' AND b.sha256 IS $hash AND b.plaintext_length IS $length);
            """, ct, transaction, ("$token", target.FirstPublicationToken), ("$account", target.AccountId),
            ("$id", target.MessageId), ("$uidl", target.Uidl), ("$hash", target.FirstRawSha256),
            ("$length", target.FirstRawLength)) != 1) throw InvalidPop3Target();
        return target;
    }

    private static bool MatchesPop3TargetRequest(Pop3UidlTarget target, Pop3ContentTargetRequest request) =>
        target.AccountId == request.AccountId && target.ScopeToken == request.ScopeToken &&
        target.AccountLifecycleVersion == request.ExpectedAccountLifecycleVersion && target.Uidl == request.Uidl &&
        target.InitialFolderId == request.InitialFolderId;

    private static bool MatchesPop3RequestedScope(Pop3ScopeRecord? scope, Pop3ContentTargetRequest request) =>
        scope is not null && scope.AccountId == request.AccountId && scope.ScopeToken == request.ScopeToken &&
        scope.AccountLifecycleVersion == request.ExpectedAccountLifecycleVersion && scope.Descriptor == request.Descriptor;

    private static bool IsPop3Uidl(string? uidl) => uidl is not null && uidl.Length <= 512 && IsProviderFetchIdentity(uidl);
    private static bool IsPop3RawHash(string? hash) => hash is not null && hash.Length == 64 &&
        hash.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string CreatePop3MessageId(string accountId, string scopeToken, long lifecycleVersion, string uidl, CancellationToken ct)
    {
        using var hashPhysicalScope = ProfilePhysicalResourceScope<IncrementalHash>.Create(
            () => IncrementalHash.CreateHash(HashAlgorithmName.SHA256), ProfileMutationDomain.CurrentPhysicalResources);
        var hash = hashPhysicalScope.Value;
        try
        {
            AppendPop3IdentityText(hash, "tapal-pop-uidl-v1", ct);
            AppendPop3IdentityText(hash, accountId, ct);
            AppendPop3IdentityText(hash, scopeToken, ct);
            Span<byte> version = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(version, lifecycleVersion);
            hash.AppendData(version);
            AppendPop3IdentityText(hash, uidl, ct);
            ct.ThrowIfCancellationRequested();
            return "pop-uidl-v1-" + Convert.ToHexStringLower(hash.GetHashAndReset());

        }
        catch (Exception physicalBodyFailure)
        { hashPhysicalScope.RecordBodyFailure(physicalBodyFailure); throw; }
    }

    private static void AppendPop3IdentityText(IncrementalHash hash, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        try
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static InvalidDataException InvalidPop3Target() =>
        new("The retained POP UIDL target or attempt is inconsistent; no source identity was adopted.");
}
