using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentFetchStore
{
    private const int MaximumCurrentProviderFetchTickets = 256;
    private const int MaximumProviderFetchIdentityCharacters = 4096;

    public Task<ProviderContentFetchAdmission> BeginProviderContentFetchAsync(
        ProviderContentFetchRequest request, CancellationToken cancellationToken)
    {
        ValidateProviderFetchRequest(request);
        if (request.Route == ProviderContentFetchRoute.Pop3)
            throw new ArgumentException("POP content fetches require explicit UIDL target reservation.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        // Records contain only immutable strings/value types, not borrowed arrays.
        return BeginProviderContentFetchCoreAsync(request, cancellationToken);
    }

    private async Task<ProviderContentFetchAdmission> BeginProviderContentFetchCoreAsync(
        ProviderContentFetchRequest request, CancellationToken token)
    {
        var lease = await AcquireOperationLeaseAsync(token);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var target = await InspectProviderFetchTargetAsync(connection, transaction, request, token);
                    if (target.Kind != ProviderContentFetchAdmissionKind.Ready) return new(target.Kind);
                    var stableId = target.MessageId!;

        var otherCurrent = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM (SELECT 1 FROM provider_content_fetch_tickets
              WHERE is_current = 1 AND NOT (account_id = $account AND message_id = $id) LIMIT 257);
            """, token, transaction, ("$account", request.AccountId), ("$id", stableId));
                    if (otherCurrent >= MaximumCurrentProviderFetchTickets)
                        return new(ProviderContentFetchAdmissionKind.ResourceLimit);
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, token);
                    var accountIncarnation = await ReadProviderFetchAccountIncarnationAsync(
                        connection, transaction, request.AccountId, encoding, token);
                    var ticket = new ProviderContentFetchTicket(Guid.NewGuid().ToString("N"), request.AccountId,
                        stableId, request.FolderId, request.Route, request.ProviderMessageId, request.ImapLocation,
                        DateTimeOffset.UtcNow, accountIncarnation);
                    // A distinct NEW pre-fetch observation may supersede an older one. The
                    // older token is never renewed, even if every visible tuple matches again.
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE account_id = $account AND message_id = $id AND is_current = 1;
            INSERT INTO provider_content_fetch_tickets
                (token, account_id, message_id, folder_id, route, provider_message_id,
                 imap_mailbox_path, imap_uid_validity, created_at_utc, is_current, is_cancelled,
                 account_incarnation_id)
            VALUES ($token, $account, $id, $folder, $route, $providerId, $mailbox, $epoch, $created, 1, 0,
                $incarnation);
            """, token, transaction, ("$token", ticket.Token), ("$account", ticket.AccountId),
                            ("$id", ticket.MessageId), ("$folder", ticket.FolderId), ("$route", ticket.Route.ToString()),
                            ("$providerId", ticket.ProviderMessageId), ("$mailbox", ticket.ImapLocation?.FolderProviderPath),
                            ("$epoch", ticket.ImapLocation?.UidValidity), ("$created", FormatInstant(ticket.CreatedAtUtc)),
                            ("$incarnation", ticket.AccountIncarnationId));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", token, transaction) != 1)
                        throw new InvalidOperationException("The provider fetch observation could not be recorded.");
                    await transaction.CommitAsync(token);
                    return new(ProviderContentFetchAdmissionKind.Ready, ticket);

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

    // Shared pure target admission: it never inserts/renews a ticket or changes
    // aliases. Final publication must also compare the already-issued token.
    private static async Task<(ProviderContentFetchAdmissionKind Kind, string? MessageId)> InspectProviderFetchTargetAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchRequest request, CancellationToken token)
    {
        // A retained ticket re-enters this shared admission during publication.
        // The check must survive an old account row being converted to a provider.
        if (LegacySampleMailboxIdentity.IsReservedAccountId(request.AccountId))
            return (ProviderContentFetchAdmissionKind.ScopeMismatch, null);
        var provider = ProviderFetchProviderKind(request.Route);
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM accounts a JOIN folders f ON f.account_id = a.id
            WHERE a.id = $account AND typeof(a.id) = 'text' AND a.provider_kind = $provider
              AND typeof(a.is_enabled) = 'integer' AND a.is_enabled = 1
              AND f.id = $folder AND typeof(f.id) = 'text'
              AND ($mailbox IS NULL OR (typeof(f.provider_path) = 'text' AND f.provider_path = $mailbox));
            """, token, transaction, ("$account", request.AccountId), ("$provider", provider),
                ("$folder", request.FolderId), ("$mailbox", request.ImapLocation?.FolderProviderPath)) != 1)
            return (ProviderContentFetchAdmissionKind.ScopeMismatch, null);

        var stableId = request.MessageIdHint;
        var hadAlias = false;
        if (request.Route == ProviderContentFetchRoute.Imap)
        {
            // Alias admission reads only. It must not create or refresh a route
            // after a network response, as the older summary resolver does.
            var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, token);
            {
                var command = CreateCommand(connection, """
                SELECT CASE WHEN typeof(message_id) = 'text'
                    AND length(CAST(message_id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(message_id AS BLOB) ELSE NULL END
                FROM provider_message_aliases WHERE account_id = $account
                    AND folder_provider_path = $mailbox AND provider_message_id = $uid
                    AND typeof(uid_validity) = 'integer' AND uid_validity = $epoch;
                """, transaction);
                await using var profilePhysical4 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$account", request.AccountId);
                    AddParameter(command, "$mailbox", request.ImapLocation!.FolderProviderPath);
                    AddParameter(command, "$uid", request.ProviderMessageId);
                    AddParameter(command, "$epoch", request.ImapLocation.UidValidity);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                    await using var profilePhysical5 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (await reader.ReadAsync(token))
                        {
                            hadAlias = true;
                            stableId = ReadProviderFetchText(reader, 0, encoding) ?? string.Empty;
                            if (!IsProviderFetchIdentity(stableId))
                                return (ProviderContentFetchAdmissionKind.LocationUncertain, null);
                        }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            if (stableId != request.MessageIdHint && await ScalarAsync<long>(connection,
                    "SELECT EXISTS(SELECT 1 FROM messages WHERE id = $hint);", token, transaction,
                    ("$hint", request.MessageIdHint)) != 0)
                return (ProviderContentFetchAdmissionKind.LocationUncertain, null);
        }

        if (await ScalarAsync<long>(connection, "SELECT EXISTS(SELECT 1 FROM messages WHERE id = $id);",
                token, transaction, ("$id", stableId)) != 1)
            return (hadAlias ? ProviderContentFetchAdmissionKind.LocationUncertain
                : ProviderContentFetchAdmissionKind.MissingTarget, null);
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM messages WHERE id = $id AND typeof(id) = 'text'
              AND typeof(account_id) = 'text' AND account_id = $account
              AND typeof(folder_id) = 'text' AND folder_id = $folder
              AND typeof(provider_message_id) = 'text' AND provider_message_id = $providerId;
            """, token, transaction, ("$id", stableId), ("$account", request.AccountId),
                ("$folder", request.FolderId), ("$providerId", request.ProviderMessageId)) != 1)
            return (ProviderContentFetchAdmissionKind.ScopeMismatch, null);

        if (request.Route == ProviderContentFetchRoute.Pop3)
        {
            var pop3 = await InspectPop3TargetForFetchAsync(connection, transaction, request, token);
            if (pop3 != ProviderContentFetchAdmissionKind.Ready) return (pop3, null);
        }

        if (request.Route == ProviderContentFetchRoute.Imap)
        {
            var location = request.ImapLocation!;
            if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_message_locations WHERE account_id = $account
                  AND message_id = $id AND typeof(folder_provider_path) = 'text' AND folder_provider_path = $mailbox
                  AND typeof(provider_message_id) = 'text' AND provider_message_id = $uid
                  AND typeof(uid_validity) = 'integer' AND uid_validity = $epoch
                  AND pending_operation_id IS NULL AND pending_destination_path IS NULL;
                """, token, transaction, ("$account", request.AccountId), ("$id", stableId),
                    ("$mailbox", location.FolderProviderPath), ("$uid", request.ProviderMessageId),
                    ("$epoch", location.UidValidity)) != 1)
                return (ProviderContentFetchAdmissionKind.LocationUncertain, null);
            if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM provider_message_locations
                    WHERE message_id = $id AND account_id IS NOT $account)
                  OR EXISTS(SELECT 1 FROM provider_message_aliases
                    WHERE message_id = $id AND account_id IS NOT $account)
                  OR EXISTS(SELECT 1 FROM provider_message_locations WHERE account_id = $account
                    AND folder_provider_path = $mailbox AND provider_message_id = $uid
                    AND typeof(uid_validity) = 'integer' AND uid_validity = $epoch AND message_id IS NOT $id)
                  OR EXISTS(SELECT 1 FROM provider_message_locations WHERE account_id = $account
                    AND folder_provider_path = $mailbox AND provider_message_id = $uid
                    AND (typeof(uid_validity) IS NOT 'integer' OR uid_validity <= 0 OR uid_validity > 4294967295))
                  OR EXISTS(SELECT 1 FROM provider_message_locations WHERE account_id = $account
                    AND (pending_operation_id IS NOT NULL OR pending_destination_path IS NOT NULL)
                    AND (folder_provider_path = $mailbox OR pending_destination_path = $mailbox
                         OR pending_destination_path IS NULL))
                  OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE account_id = $account
                    AND folder_provider_path = $mailbox AND provider_message_id = $uid
                    AND (typeof(uid_validity) IS NOT 'integer' OR uid_validity <= 0 OR uid_validity > 4294967295));
                """, token, transaction, ("$id", stableId), ("$account", request.AccountId),
                    ("$mailbox", location.FolderProviderPath), ("$uid", request.ProviderMessageId),
                    ("$epoch", location.UidValidity)) != 0)
                return (ProviderContentFetchAdmissionKind.LocationUncertain, null);
        }

        // Unknown, NULL, held-send and malformed states all hold. A foreign
        // association with this message ID must not be hidden by account filtering.
        if (await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue
              WHERE (message_id = $id OR (account_id = $account AND
                    (message_id IS NULL OR typeof(message_id) IS NOT 'text'
                     OR length(CAST(message_id AS BLOB)) > 16384 OR length(trim(message_id)) = 0)))
                AND (account_id IS NOT $account OR typeof(status) IS NOT 'text'
                     OR status NOT IN ('completed', 'cancelled')));
            """, token, transaction, ("$id", stableId), ("$account", request.AccountId)) != 0)
            return (ProviderContentFetchAdmissionKind.PendingLocalOperation, null);

        return (ProviderContentFetchAdmissionKind.Ready, stableId);
    }

    public Task<ProviderContentFetchObservation> ReadProviderContentFetchAsync(string token, CancellationToken cancellationToken)
    {
        ValidateProviderFetchToken(token);
        return ObserveProviderContentFetchAsync(token, cancel: false, cancellationToken);
    }

    public Task<ProviderContentFetchObservation> CancelProviderContentFetchAsync(string token, CancellationToken cancellationToken)
    {
        ValidateProviderFetchToken(token);
        return ObserveProviderContentFetchAsync(token, cancel: true, cancellationToken);
    }

    public Task<ProviderContentFetchObservation> CancelProviderContentFetchAsync(
        string accountId, string token, CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        ValidateProviderFetchToken(token);
        return ObserveProviderContentFetchAsync(token, cancel: true, cancellationToken, accountId);
    }

    public Task<ProviderContentFetchCurrentSnapshot> ListCurrentProviderContentFetchesAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        cancellationToken.ThrowIfCancellationRequested();
        return ListCurrentProviderContentFetchesCoreAsync(accountId, cancellationToken);
    }

    private async Task<ProviderContentFetchCurrentSnapshot> ListCurrentProviderContentFetchesCoreAsync(
        string accountId, CancellationToken token)
    {
        var lease = await AcquireOperationLeaseAsync(token);
        await using var profilePhysical6 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(token);
            var connection = await OpenConnectionAsync(token);
            await using var profilePhysical7 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical8 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, token);
                    var observedAtUtc = DateTimeOffset.UtcNow;
                    var tokens = new List<string>();
                    // Probe one beyond the global current-ticket cap, never return a prefix.
                    // No live-account join: retained evidence is recoverable by exact scope
                    // even when an account row has disappeared.
                    {
            var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(token) = 'text' AND length(CAST(token AS BLOB)) BETWEEN 32 AND 128
                THEN CAST(token AS BLOB) ELSE NULL END
            FROM provider_content_fetch_tickets WHERE account_id = $account AND is_current = 1
            ORDER BY token LIMIT $probeLimit;
            """, transaction);
                        await using var profilePhysical9 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$account", accountId);
                            AddParameter(command, "$probeLimit", MaximumCurrentProviderFetchTickets + 1);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                            await using var profilePhysical10 = RetainProfileSqlResource(reader);
                            try
                            {
                                while (await reader.ReadAsync(token))
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (tokens.Count == MaximumCurrentProviderFetchTickets)
                                        return new(ProviderContentFetchCurrentSnapshotKind.LimitExceeded, accountId, observedAtUtc,
                                            Array.Empty<ProviderContentFetchObservation>());
                                    var storedToken = ReadProviderFetchText(reader, 0, encoding);
                                    if (!IsProviderFetchToken(storedToken)) throw InvalidProviderFetchTicket();
                                    tokens.Add(storedToken!);
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    var observations = new List<ProviderContentFetchObservation>(tokens.Count);
                    foreach (var storedToken in tokens)
                    {
                        token.ThrowIfCancellationRequested();
                        var observation = await ReadProviderFetchTicketAsync(connection, transaction, storedToken, encoding, token);
                        if (observation.Kind != ProviderContentFetchObservationKind.Current || observation.Ticket is null ||
                            !string.Equals(observation.Ticket.AccountId, accountId, StringComparison.Ordinal) ||
                            !string.Equals(observation.Ticket.Token, storedToken, StringComparison.Ordinal))
                            throw InvalidProviderFetchTicket();
                        observations.Add(observation);
                    }
                    await transaction.CommitAsync(token);
                    return new(ProviderContentFetchCurrentSnapshotKind.Complete, accountId, observedAtUtc,
                        Array.AsReadOnly(observations.ToArray()));

                }
                catch (Exception profileBodyFailure)
                {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private async Task<ProviderContentFetchObservation> ObserveProviderContentFetchAsync(
        string token, bool cancel, CancellationToken cancellationToken, string? expectedAccountId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical11 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical11.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical12 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: !cancel));
                using var profilePhysical13 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
        if (expectedAccountId is not null && await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets
                    WHERE token = $token AND typeof(account_id) = 'text' AND account_id = $account);
                """, cancellationToken, transaction, ("$token", token), ("$account", expectedAccountId)) != 1)
                        return new(ProviderContentFetchObservationKind.Unknown);
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken);
                    var result = await ReadProviderFetchTicketAsync(connection, transaction, token, encoding, cancellationToken);
                    if (expectedAccountId is not null && result.Ticket is not null &&
                        !string.Equals(result.Ticket.AccountId, expectedAccountId, StringComparison.Ordinal))
                        throw InvalidProviderFetchTicket();
                    if (cancel && result.Kind != ProviderContentFetchObservationKind.Unknown)
                    {
            await ExecuteNonQueryAsync(connection, """
                UPDATE provider_content_fetch_tickets SET is_current = 0, is_cancelled = 1
                WHERE token = $token AND ($account IS NULL OR account_id = $account);
                """, cancellationToken, transaction, ("$token", token), ("$account", expectedAccountId));
                        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                            throw new InvalidOperationException("The provider fetch observation could not be cancelled.");
                        result = result with { Kind = ProviderContentFetchObservationKind.Cancelled };
                    }
                    await transaction.CommitAsync(cancellationToken);
                    return result;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ProviderContentFetchObservation> ReadProviderFetchTicketAsync(
        SqliteConnection connection, SqliteTransaction transaction, string token, Encoding encoding, CancellationToken ct)
    {
        static string Text(string column) => $"CASE WHEN typeof({column}) = 'text' AND length(CAST({column} AS BLOB)) BETWEEN 1 AND 16384 THEN CAST({column} AS BLOB) ELSE NULL END";
        var command = CreateCommand(connection,
            $"SELECT {Text("account_id")}, {Text("message_id")}, {Text("folder_id")}, {Text("route")}, " +
            $"{Text("provider_message_id")}, {Text("imap_mailbox_path")}, {Text("created_at_utc")}, " +
            "imap_uid_validity, typeof(imap_uid_validity), is_current, typeof(is_current), is_cancelled, typeof(is_cancelled), " +
            $"typeof(imap_mailbox_path), {AccountIncarnationSql("account_incarnation_id")}, " +
            "typeof(account_incarnation_id) FROM provider_content_fetch_tickets WHERE token = $token;", transaction);
        await using var profilePhysical14 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$token", token);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical15 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return new(ProviderContentFetchObservationKind.Unknown);
                var account = ReadProviderFetchText(reader, 0, encoding);
                var message = ReadProviderFetchText(reader, 1, encoding);
                var folder = ReadProviderFetchText(reader, 2, encoding);
                var routeText = ReadProviderFetchText(reader, 3, encoding);
                var providerId = ReadProviderFetchText(reader, 4, encoding);
                var mailbox = ReadProviderFetchText(reader, 5, encoding);
                var createdText = ReadProviderFetchText(reader, 6, encoding);
                if (!IsProviderFetchIdentity(account) || !IsProviderFetchIdentity(message) || !IsProviderFetchIdentity(folder) ||
                    !IsProviderFetchIdentity(providerId) || !Enum.TryParse<ProviderContentFetchRoute>(routeText, out var route) ||
                    !Enum.IsDefined(route) || route.ToString() != routeText || createdText is null || createdText.Length > 64 ||
                    !DateTimeOffset.TryParseExact(createdText, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var created) ||
                    reader.GetString(10) != "integer" || reader.GetString(12) != "integer")
                    throw InvalidProviderFetchTicket();
                var current = reader.GetInt64(9);
                var cancelled = reader.GetInt64(11);
                if (current is not (0 or 1) || cancelled is not (0 or 1) || (cancelled == 1 && current != 0))
                    throw InvalidProviderFetchTicket();
                RemoteMessageLocation? location = null;
                if (route == ProviderContentFetchRoute.Imap)
                {
                    if (!IsProviderFetchIdentity(mailbox) || reader.GetString(8) != "integer" ||
                        reader.GetInt64(7) is not (> 0 and <= uint.MaxValue) || !IsCanonicalProviderUid(providerId!))
                        throw InvalidProviderFetchTicket();
                    location = new(mailbox!, providerId!, (uint)reader.GetInt64(7));
                }
                else if (reader.GetString(8) != "null" || reader.GetString(13) != "null")
                    throw InvalidProviderFetchTicket();
                if (route == ProviderContentFetchRoute.Pop3 && !IsPop3Uidl(providerId)) throw InvalidProviderFetchTicket();
                var accountIncarnation = ReadProviderFetchAccountIncarnation(reader, 14, 15, encoding);
                var ticket = new ProviderContentFetchTicket(token, account!, message!, folder!, route, providerId!, location,
                    created, accountIncarnation);
                return new(cancelled == 1 ? ProviderContentFetchObservationKind.Cancelled
                    : current == 1 ? ProviderContentFetchObservationKind.Current : ProviderContentFetchObservationKind.Stale, ticket);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    // Capture only the account row inside the same BEGIN IMMEDIATE transaction
    // that admits the new ticket. Never infer this value when reading history.
    private static async Task<string?> ReadProviderFetchAccountIncarnationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection,
            $"SELECT {AccountIncarnationSql("account_incarnation_id")}, typeof(account_incarnation_id) " +
            "FROM accounts WHERE id = $account;", transaction);
        await using var profilePhysical16 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical17 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) throw InvalidProviderFetchTicket();
                return ReadProviderFetchAccountIncarnation(reader, 0, 1, encoding);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string AccountIncarnationSql(string column) =>
        $"CASE WHEN typeof({column}) = 'text' AND length(CAST({column} AS BLOB)) = 32 " +
        $"THEN CAST({column} AS BLOB) ELSE NULL END";

    private static string? ReadProviderFetchAccountIncarnation(
        SqliteDataReader reader, int valueOrdinal, int typeOrdinal, Encoding encoding)
    {
        var type = reader.GetString(typeOrdinal);
        if (type == "null")
        {
            if (!reader.IsDBNull(valueOrdinal)) throw InvalidProviderFetchTicket();
            return null;
        }
        if (type != "text") throw InvalidProviderFetchTicket();
        var value = ReadProviderFetchText(reader, valueOrdinal, encoding);
        if (value is null || !Guid.TryParseExact(value, "N", out var parsed) || parsed == Guid.Empty ||
            !string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal))
            throw InvalidProviderFetchTicket();
        return value;
    }

    private static async Task<Encoding> ReadProviderFetchEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken token)
    {
        var command = CreateCommand(connection, "PRAGMA encoding;", transaction);
        await using var profilePhysical18 = RetainProfileSqlResource(command);
        try
        {
            return (await command.ExecuteScalarAsync(token)) switch
            {
                "UTF-8" => new UTF8Encoding(false, true),
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw InvalidProviderFetchTicket()
            };

        }
        catch (Exception profileBodyFailure)
        {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string? ReadProviderFetchText(SqliteDataReader reader, int ordinal, Encoding encoding) =>
        ReadProviderFetchText(reader, ordinal, encoding, 16384, null);

    // New callers must admit native length/type and actual destinations before
    // this array factory. Legacy callers retain their exact original bound.
    private static string? ReadProviderFetchText(SqliteDataReader reader, int ordinal, Encoding encoding,
        int maximumEncodedBytes, int? expectedEncodedBytes)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var bytes = reader.GetFieldValue<byte[]>(ordinal);
        try
        {
            if (bytes.Length > maximumEncodedBytes || expectedEncodedBytes is { } exact && bytes.Length != exact) return null;
            try { return encoding.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static InvalidDataException InvalidProviderFetchTicket() =>
        new("The stored provider fetch observation is malformed; no content was changed.");

    private static void ValidateProviderFetchRequest(ProviderContentFetchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Route) || !IsProviderFetchIdentity(request.AccountId) ||
            !IsProviderFetchIdentity(request.MessageIdHint) || !IsProviderFetchIdentity(request.FolderId) ||
            !IsProviderFetchIdentity(request.ProviderMessageId))
            throw new ArgumentException("A bounded exact provider fetch target is required.", nameof(request));
        if (request.Route == ProviderContentFetchRoute.Imap)
        {
            var location = request.ImapLocation;
            if (location is null || !IsProviderFetchIdentity(location.FolderProviderPath) ||
                location.ProviderMessageId != request.ProviderMessageId || location.UidValidity is not > 0 ||
                !IsCanonicalProviderUid(request.ProviderMessageId))
                throw new ArgumentException("IMAP admission requires an exact positive UID and UIDVALIDITY.", nameof(request));
        }
        else if (request.ImapLocation is not null)
            throw new ArgumentException("Only the IMAP route accepts an IMAP location.", nameof(request));
        if (request.Route == ProviderContentFetchRoute.Pop3 && !IsPop3Uidl(request.ProviderMessageId))
            throw new ArgumentException("A bounded exact POP UIDL is required.", nameof(request));
        // At most six bounded identity strings, below the 32Ki-character request budget.
    }

    private static bool IsCanonicalProviderUid(string value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid > 0 &&
        uid.ToString(CultureInfo.InvariantCulture) == value;

    private static bool IsProviderFetchIdentity(string? value)
    {
        if (value is null || value.Length == 0 || value.Length > MaximumProviderFetchIdentityCharacters ||
            string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index])) return false;
            if (char.IsHighSurrogate(value[index]))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index])) return false;
            }
            else if (char.IsLowSurrogate(value[index])) return false;
        }
        return true;
    }

    private static void ValidateProviderFetchToken(string token)
    {
        if (!IsProviderFetchToken(token))
            throw new ArgumentException("A provider fetch token must contain 32 lowercase hexadecimal characters.", nameof(token));
    }

    private static bool IsProviderFetchToken(string? token) => token is not null && token.Length == 32 &&
        token.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static void ValidateProviderFetchAccount(string accountId)
    {
        if (!IsProviderFetchIdentity(accountId))
            throw new ArgumentException("A bounded exact account identity is required.", nameof(accountId));
    }

    private static string ProviderFetchProviderKind(ProviderContentFetchRoute route) => route switch
    {
        ProviderContentFetchRoute.Gmail => MailProviderKind.Gmail.ToString(),
        ProviderContentFetchRoute.Graph => MailProviderKind.MicrosoftGraph.ToString(),
        ProviderContentFetchRoute.Imap => MailProviderKind.ImapSmtp.ToString(),
        ProviderContentFetchRoute.Pop3 => MailProviderKind.Pop3.ToString(),
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };
}
