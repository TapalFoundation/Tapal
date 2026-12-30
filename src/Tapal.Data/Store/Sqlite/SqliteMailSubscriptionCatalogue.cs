// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IMailSubscriptionCatalogueStore
{
    // Native type/encoded lengths precede every stored text materialization.
    // Byte ceilings admit both original UTF8 and UTF16 database encodings.
    private const string MailSubscriptionColumns = """
        entry.id, typeof(entry.id), length(CAST(entry.id AS BLOB)),
        entry.account_id, typeof(entry.account_id), length(CAST(entry.account_id AS BLOB)),
        entry.account_incarnation_id, typeof(entry.account_incarnation_id), length(CAST(entry.account_incarnation_id AS BLOB)),
        entry.list_id, typeof(entry.list_id), length(CAST(entry.list_id AS BLOB)),
        entry.source_database_epoch, typeof(entry.source_database_epoch), length(CAST(entry.source_database_epoch AS BLOB)),
        entry.source_message_id, typeof(entry.source_message_id), length(CAST(entry.source_message_id AS BLOB)),
        entry.source_message_incarnation, typeof(entry.source_message_incarnation), length(CAST(entry.source_message_incarnation AS BLOB)),
        entry.source_folder_id, typeof(entry.source_folder_id), length(CAST(entry.source_folder_id AS BLOB)),
        entry.saved_at_utc, typeof(entry.saved_at_utc), length(CAST(entry.saved_at_utc AS BLOB)),
        entry.observed_at_utc, typeof(entry.observed_at_utc), length(CAST(entry.observed_at_utc AS BLOB)),
        entry.revision, typeof(entry.revision),
        entry.user_mark_state, typeof(entry.user_mark_state),
        entry.user_marked_at_utc, typeof(entry.user_marked_at_utc), length(CAST(entry.user_marked_at_utc AS BLOB)),
        entry.user_mark_account_id, typeof(entry.user_mark_account_id), length(CAST(entry.user_mark_account_id AS BLOB)),
        entry.user_mark_database_epoch, typeof(entry.user_mark_database_epoch), length(CAST(entry.user_mark_database_epoch AS BLOB)),
        EXISTS(SELECT 1 FROM accounts account
            WHERE account.id COLLATE BINARY = entry.account_id
                AND account.account_incarnation_id COLLATE BINARY = entry.account_incarnation_id)
        """;

    private const string MailSubscriptionScope = """
        WHERE ($account IS NULL OR
            (entry.account_id COLLATE BINARY = $account
                AND entry.account_incarnation_id COLLATE BINARY = $accountIncarnation))
        """;

    // Built-in NOCASE is used only with the one admitted NUL-free ASCII
    // List-ID policy. Account/incarnation and every raw proof stay BINARY.
    private const string MailSubscriptionSemanticScope = """
        WHERE entry.account_id COLLATE BINARY = $account
            AND entry.account_incarnation_id COLLATE BINARY = $accountIncarnation
            AND entry.list_id COLLATE NOCASE = $list
        """;

    public Task<MailSubscriptionCatalogueObservation> ReadMailSubscriptionsAsync(
        MailSubscriptionCatalogueQuery query, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        if ((query.AccountId is null) != (query.AccountIncarnationId is null) ||
            query.AccountId is { } account && !IsExactMailSourceLifetimeId(account) ||
            query.AccountIncarnationId is { } incarnation && !IsCanonicalMailSourceAccountIncarnation(incarnation) ||
            query.UserTrackingStateFilter is { } state && !Enum.IsDefined(state))
            throw new ArgumentException("Choose an exact saved-list account scope.", nameof(query));
        var matching = query.MatchingListId is not null;
        if (matching ? query.AccountId is null || query.UserTrackingStateFilter is not null ||
                !ObservedMailingListIdentity.IsSupported(query.MatchingListId) ||
                !LocalArchiveGeneration.IsCanonical(query.ExpectedDatabaseEpoch)
            : query.ExpectedDatabaseEpoch is not null)
            throw new ArgumentException("Choose one exact matching-list scope with all tracking states.", nameof(query));
        if (page.Offset < 0 || page.Limit is < 1 or > MailSubscriptionCatalogueLimits.MaximumPageSize)
            throw new ArgumentException("Choose a supported saved-list page.", nameof(page));
        var input = query with { };
        var capturedPage = page with { };
        Task<MailSubscriptionCatalogueObservation> ReadCore() =>
            RunMailSubscriptionTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            if (matching && !string.Equals(epoch, input.ExpectedDatabaseEpoch, StringComparison.Ordinal))
                return new MailSubscriptionCatalogueObservation(epoch,
                    new PageResult<MailSubscriptionEntrySnapshot>(Array.Empty<MailSubscriptionEntrySnapshot>(),
                        capturedPage.Offset, capturedPage.Limit, 0, false))
                { Disposition = MailSubscriptionCatalogueDisposition.OriginalChanged };
            (string Name, object? Value)[] scope = matching
                ? [("$account", input.AccountId), ("$accountIncarnation", input.AccountIncarnationId),
                    ("$list", input.MatchingListId), ("$epoch", epoch)]
                : input.UserTrackingStateFilter is { } filter
                    ? [("$account", input.AccountId), ("$accountIncarnation", input.AccountIncarnationId), ("$userState", (int)filter)]
                    : [("$account", input.AccountId), ("$accountIncarnation", input.AccountIncarnationId)];
            var where = matching ? MailSubscriptionSemanticScope : MailSubscriptionScope +
                (input.UserTrackingStateFilter is null ? string.Empty : " AND COALESCE(entry.user_mark_state,0) = $userState");
            var summary = matching ? await ReadMailSubscriptionMatchingSummaryAsync(connection, transaction,
                input, scope, token).ConfigureAwait(false) : null;
            var total = summary?.Total ?? await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM mail_subscription_entries entry " + where + ";",
                token, transaction, scope).ConfigureAwait(false);
            var rows = await ReadMailSubscriptionRowsAsync(connection, transaction, epoch,
                "SELECT " + MailSubscriptionColumns + " FROM mail_subscription_entries entry " + where + "\n" +
                "ORDER BY entry.saved_at_utc COLLATE BINARY DESC, entry.id COLLATE BINARY LIMIT $limit OFFSET $offset;",
                capturedPage.Limit + 1, token,
                [.. scope, ("$limit", capturedPage.Limit + 1), ("$offset", capturedPage.Offset)]).ConfigureAwait(false);
            if (matching && rows.Count != Math.Min((long)capturedPage.Limit + 1, Math.Max(0, total - capturedPage.Offset)))
                throw InvalidMailSubscriptionRow();
            var more = rows.Count > capturedPage.Limit;
            if (more) rows.RemoveAt(rows.Count - 1);
            return new MailSubscriptionCatalogueObservation(epoch,
                new PageResult<MailSubscriptionEntrySnapshot>(Array.AsReadOnly(rows.ToArray()),
                    capturedPage.Offset, capturedPage.Limit, total, more)) { MatchingChoices = summary };
        }, cancellationToken);
        // Only the new whole-cohort read is scheduled off UI, as in original
        // local metrics. Task.Run unwraps/retains the SAME whole transaction;
        // normal/default reads keep their original inline behavior.
        return matching ? Task.Run(ReadCore, cancellationToken) : ReadCore();
    }

    private static async Task<MailSubscriptionMatchingChoicesSummary> ReadMailSubscriptionMatchingSummaryAsync(
        SqliteConnection connection, SqliteTransaction transaction, MailSubscriptionCatalogueQuery input,
        (string Name, object? Value)[] scope, CancellationToken token)
    {
        var observedAt = DateTimeOffset.UtcNow;
        const string state = """
            CASE WHEN entry.user_mark_state IS NULL THEN -1
                WHEN typeof(entry.user_mark_state)='integer' AND entry.user_mark_state BETWEEN 0 AND 4
                    THEN entry.user_mark_state ELSE -2 END
            """;
        const string provenance = """
            CASE WHEN entry.user_mark_state IS NULL THEN 0
                WHEN entry.user_mark_account_id COLLATE BINARY=entry.account_id
                    AND entry.user_mark_database_epoch COLLATE BINARY=$epoch THEN 1 ELSE 2 END
            """;
        // Constant-sized min/max observations over the WHOLE same relation.
        // Unmarked=-1 differs from explicit NeedsReview=0. No row wins a mark.
        var sql = $"SELECT COUNT(*),typeof(COUNT(*)),MIN({state}),typeof(MIN({state})),MAX({state}),typeof(MAX({state}))," +
            $"MIN({provenance}),typeof(MIN({provenance})),MAX({provenance}),typeof(MAX({provenance})) " +
            "FROM mail_subscription_entries entry " + MailSubscriptionSemanticScope + ";";
        var values = await ReadLocalProfileRowsAsync(connection, transaction, sql, reader =>
        {
            if (reader.FieldCount != 10) throw InvalidMailSubscriptionRow();
            long Integer(int ordinal, long minimum, long maximum)
            {
                if (reader.GetString(ordinal + 1) != "integer") throw InvalidMailSubscriptionRow();
                var value = reader.GetInt64(ordinal);
                return value >= minimum && value <= maximum ? value : throw InvalidMailSubscriptionRow();
            }
            var total = Integer(0, 0, long.MaxValue);
            var different = false; var mixedProvenance = false;
            if (total == 0)
            {
                for (var ordinal = 2; ordinal < 10; ordinal += 2)
                    if (!reader.IsDBNull(ordinal) || reader.GetString(ordinal + 1) != "null") throw InvalidMailSubscriptionRow();
            }
            else
            {
                var first = Integer(2, -1, 4); var last = Integer(4, -1, 4);
                var minimumKind = Integer(6, 0, 2); var maximumKind = Integer(8, 0, 2);
                if (first > last || minimumKind > maximumKind) throw InvalidMailSubscriptionRow();
                different = first != last; mixedProvenance = minimumKind != maximumKind;
            }
            return new MailSubscriptionMatchingChoicesSummary(input.AccountId!, input.AccountIncarnationId!,
                input.MatchingListId!, observedAt, total, different, mixedProvenance);
        }, 1, token, scope, capacityMessage: "The saved-list matching summary exceeded its one original row.").ConfigureAwait(false);
        return values.Count == 1 ? values[0] : throw InvalidMailSubscriptionRow();
    }

    public Task<MailSubscriptionMutationResult> KeepMailSubscriptionAsync(
        KeepMailSubscriptionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        var expectedEpoch = request.ExpectedDatabaseEpoch;
        RequireMailSubscriptionEpoch(expectedEpoch);
        var source = request.Source with { };
        if (!IsCompleteMailSourceLifetimeClaim(source) ||
            !ObservedMailingListIdentity.IsSupported(request.ObservedListId))
            throw new ArgumentException("Choose one complete original mailing-list source.", nameof(request));
        var listId = request.ObservedListId;
        // NOCASE can scan an account even with LIMIT 2. Start the SAME complete
        // original transaction off UI after immutable argument capture. The
        // unwrapped Task retains initialization, commit outcome and cleanup;
        // cancellation never retires a still-running physical transaction.
        return Task.Run(() => RunMailSubscriptionTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            if (!string.Equals(epoch, expectedEpoch, StringComparison.Ordinal))
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.OriginalChanged);

            // The actual immediate write transaction is already open. First
            // prove this OWN raw spelling/source; semantic equality never
            // replaces the original selected-MIME evidence or lifetime check.
            if (!await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, source, token).ConfigureAwait(false) ||
                !await HasOriginalMailSubscriptionListIdAsync(connection, transaction, source.MessageId, listId, token).ConfigureAwait(false))
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.SourceUnavailable);
            var matchingQuery = new MailSubscriptionCatalogueQuery(source.AccountId, source.AccountIncarnationId)
            { MatchingListId = listId, ExpectedDatabaseEpoch = epoch };
            var existing = await ReadMailSubscriptionRowsAsync(connection, transaction, epoch,
                "SELECT " + MailSubscriptionColumns + " FROM mail_subscription_entries entry " + MailSubscriptionSemanticScope +
                " ORDER BY entry.id COLLATE BINARY LIMIT 2;", 2, token, ("$account", source.AccountId),
                ("$accountIncarnation", source.AccountIncarnationId), ("$list", listId)).ConfigureAwait(false);
            if (existing.Count > 1)
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.MatchingChoicesRequireReview)
                { MatchingChoicesQuery = matchingQuery };
            if (existing.Count == 1)
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.AlreadyTracked, existing[0])
                { MatchingChoicesQuery = matchingQuery };

            var folder = await ScalarAsync<string?>(connection,
                "SELECT CASE WHEN typeof(folder_id) = 'text' AND length(CAST(folder_id AS BLOB)) BETWEEN 1 AND $folderMaximumBytes " +
                "THEN folder_id ELSE '' END FROM messages WHERE id COLLATE BINARY = $message AND account_id COLLATE BINARY = $account;",
                token, transaction, ("$message", source.MessageId), ("$account", source.AccountId),
                ("$folderMaximumBytes", MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes)).ConfigureAwait(false);
            if (folder is null || folder.Length > MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdCharacters ||
                !IsProviderFetchIdentity(folder))
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.SourceUnavailable);

            // The actual store allocates a fresh tracking identity. Re-keeping
            // after Forget cannot reuse a caller-supplied ID to satisfy old CAS.
            var id = Guid.NewGuid().ToString("N");
            var now = FormatInstant(DateTimeOffset.UtcNow);
            await WriteLocalProfileRowAsync(connection, transaction, """
                INSERT INTO mail_subscription_entries(id,account_id,account_incarnation_id,list_id,
                    source_database_epoch,source_message_id,source_message_incarnation,source_folder_id,
                    saved_at_utc,observed_at_utc,revision)
                VALUES($id,$account,$accountIncarnation,$list,$epoch,$message,$messageIncarnation,$folder,$now,$now,1);
                """, "The saved-list write did not affect its one original row.", token,
                ("$id", id), ("$account", source.AccountId), ("$accountIncarnation", source.AccountIncarnationId),
                ("$list", listId), ("$epoch", epoch), ("$message", source.MessageId),
                ("$messageIncarnation", source.MessageLocalIncarnationToken), ("$folder", folder), ("$now", now)).ConfigureAwait(false);
            var created = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, id, token).ConfigureAwait(false)
                ?? throw InvalidMailSubscriptionRow();
            return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.Acknowledged, created)
            { MatchingChoicesQuery = matchingQuery };
        }, cancellationToken), cancellationToken);
    }

    public Task<MailSubscriptionMutationResult> SetMailSubscriptionUserMarkAsync(
        MailSubscriptionUserMarkRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var expected = CaptureMailSubscriptionVersion(request.Expected);
        var state = request.State;
        if (state is { } choice && !Enum.IsDefined(choice))
            throw new ArgumentException("Choose a supported user tracking state.", nameof(request));
        return RunMailSubscriptionTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            if (!string.Equals(epoch, expected.DatabaseEpoch, StringComparison.Ordinal))
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.OriginalChanged);
            var current = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, expected.EntryId, token).ConfigureAwait(false);
            if (current is null || current.Version != expected)
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.OriginalChanged);
            // No-op detection follows the exact version check. Imported/older
            // owner/epoch marks are not silently reaffirmed by an equal state.
            if (state is null ? current.Entry.UserMark is null : current.Entry.UserMark is { } old &&
                old.State == state.Value && old.AccountId == current.Entry.AccountId && old.DatabaseEpoch == epoch)
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.AlreadyCurrent, current);
            if (expected.Revision >= long.MaxValue - 1)
                throw new InvalidOperationException("The tracking revision limit was reached; preserve the saved row.");
            var revision = checked(expected.Revision + 1);
            MailSubscriptionUserMark? mark = state is { } selected
                ? new(selected, DateTimeOffset.UtcNow, current.Entry.AccountId, epoch) : null;
            await WriteLocalProfileRowAsync(connection, transaction, """
                UPDATE mail_subscription_entries SET user_mark_state=$state,user_marked_at_utc=$at,
                    user_mark_account_id=$account,user_mark_database_epoch=$markEpoch,revision=$next
                    WHERE id COLLATE BINARY=$id AND revision=$expected;
                """, "The tracking annotation did not affect its exact original row.", token,
                ("$state", mark is null ? null : (int)mark.State),
                ("$at", mark is null ? null : FormatInstant(mark.MarkedAtUtc)),
                ("$account", mark?.AccountId), ("$markEpoch", mark?.DatabaseEpoch),
                ("$next", revision), ("$id", expected.EntryId), ("$expected", expected.Revision)).ConfigureAwait(false);
            var readback = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, expected.EntryId, token).ConfigureAwait(false);
            var wanted = current.Entry with { Revision = revision, UserMark = mark };
            if (readback is null || readback.Entry != wanted ||
                readback.Version != new MailSubscriptionEntryVersion(epoch, expected.EntryId, revision)) throw InvalidMailSubscriptionRow();
            return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.Acknowledged, readback);
        }, cancellationToken);
    }

    public Task<MailSubscriptionMutationResult> ForgetMailSubscriptionAsync(
        MailSubscriptionEntryVersion expected, CancellationToken cancellationToken)
    {
        var original = CaptureMailSubscriptionVersion(expected);
        return RunMailSubscriptionTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            if (!string.Equals(epoch, original.DatabaseEpoch, StringComparison.Ordinal))
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.OriginalChanged);
            var current = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, original.EntryId, token).ConfigureAwait(false);
            if (current is null || current.Version != original)
                return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.OriginalChanged);
            // Forget is this saved tracking choice only. A missing/inactive
            // account or deleted source does not prevent removing the choice.
            await WriteLocalProfileRowAsync(connection, transaction,
                "DELETE FROM mail_subscription_entries WHERE id COLLATE BINARY = $id AND revision = $revision;",
                "The saved-list removal did not affect its exact original row.", token,
                ("$id", original.EntryId), ("$revision", original.Revision)).ConfigureAwait(false);
            return new MailSubscriptionMutationResult(MailSubscriptionMutationDisposition.Acknowledged,
                RemovedVersion: original);
        }, cancellationToken);
    }

    public Task<MailSubscriptionSourceObservation> ObserveMailSubscriptionSourceAsync(
        MailSubscriptionEntryVersion expected, CancellationToken cancellationToken)
    {
        var original = CaptureMailSubscriptionVersion(expected);
        return RunMailSubscriptionTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            var held = new MailSubscriptionSourceObservation(MailSubscriptionSourceDisposition.Unavailable, original, null);
            if (!string.Equals(epoch, original.DatabaseEpoch, StringComparison.Ordinal)) return held;
            var current = await ReadMailSubscriptionByIdAsync(connection, transaction, epoch, original.EntryId, token).ConfigureAwait(false);
            if (current is null || current.Version != original || !current.AccountCurrent ||
                !current.SourceOriginMatchesCurrentDatabase) return held;
            var entry = current.Entry;
            var source = new MailSourceLifetimeClaim(entry.AccountId, entry.AccountIncarnationId,
                entry.SourceMessageId, entry.SourceMessageIncarnation);
            if (!IsCompleteMailSourceLifetimeClaim(source) ||
                !await ObserveMailSourceLifetimeInTransactionAsync(connection, transaction, source, token).ConfigureAwait(false) ||
                !await HasOriginalMailSubscriptionListIdAsync(connection, transaction, source.MessageId, entry.ListId, token).ConfigureAwait(false))
                return held;
            return new MailSubscriptionSourceObservation(MailSubscriptionSourceDisposition.Available, original, source);
        }, cancellationToken);
    }

    private Task<T> RunMailSubscriptionTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> body, CancellationToken token,
        Action<SqliteConnection>? configureConnection = null) =>
        RunLocalProfileTransactionAsync(write, body, token, configureConnection,
            static (result, failures) => result is MailSubscriptionMutationResult
                { Disposition: MailSubscriptionMutationDisposition.Acknowledged } acknowledged
                    ? new MailSubscriptionAcknowledgedCleanupException(acknowledged, new AggregateException(failures)) : null,
            static failure => new MailSubscriptionCommitUncertainException(failure),
            "The original profile identity is unavailable for saved Mail Subscriptions.");

    private static async Task<MailSubscriptionEntrySnapshot?> ReadMailSubscriptionByIdAsync(
        SqliteConnection connection, SqliteTransaction transaction, string epoch, string id, CancellationToken token)
    {
        var rows = await ReadMailSubscriptionRowsAsync(connection, transaction, epoch,
            "SELECT " + MailSubscriptionColumns + " FROM mail_subscription_entries entry WHERE entry.id COLLATE BINARY = $id LIMIT 2;",
            2, token, ("$id", id)).ConfigureAwait(false);
        return rows.Count switch { 0 => null, 1 => rows[0], _ => throw InvalidMailSubscriptionRow() };
    }

    private static async Task<List<MailSubscriptionEntrySnapshot>> ReadMailSubscriptionRowsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string epoch, string sql, int maximumRows,
        CancellationToken token, params (string Name, object? Value)[] values)
    {
        if (maximumRows is < 1 or > MailSubscriptionCatalogueLimits.MaximumPageSize + 1)
            throw new ArgumentOutOfRangeException(nameof(maximumRows));
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var rows = new List<MailSubscriptionEntrySnapshot>(maximumRows);
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var value in values) AddParameter(command, value.Name, value.Value);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token).ConfigureAwait(false));
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (rows.Count == maximumRows) throw InvalidMailSubscriptionRow();
                var id = LocalProfileStoredText(reader, 0, 128);
                var account = LocalProfileStoredText(reader, 3, 4000);
                var accountIncarnation = LocalProfileStoredText(reader, 6, 128);
                var listId = LocalProfileStoredText(reader, 9, MailSubscriptionCatalogueLimits.MaximumListIdEncodedBytes);
                var sourceEpoch = LocalProfileStoredText(reader, 12, 128);
                var message = LocalProfileStoredText(reader, 15, 4000);
                var messageIncarnation = LocalProfileStoredText(reader, 18, 128);
                var folder = LocalProfileStoredText(reader, 21,
                    MailSubscriptionCatalogueStorageFormat.MaximumSourceFolderIdEncodedBytes);
                var saved = MailSubscriptionStoredInstant(LocalProfileStoredText(reader, 24, 132));
                var observed = MailSubscriptionStoredInstant(LocalProfileStoredText(reader, 27, 132));
                if (reader.GetString(31) != "integer") throw InvalidMailSubscriptionRow();
                var revision = reader.GetInt64(30);
                var userMark = ReadMailSubscriptionUserMark(reader);
                var accountCurrent = reader.GetInt64(43) switch
                { 0 => false, 1 => true, _ => throw InvalidMailSubscriptionRow() };
                var entry = new MailSubscriptionEntry(id, account, accountIncarnation, listId,
                    sourceEpoch, message, messageIncarnation, folder, saved, observed, revision) { UserMark = userMark };
                if (!MailSubscriptionCatalogueStorageFormat.IsValidStoredEntry(entry)) throw InvalidMailSubscriptionRow();
                rows.Add(new(new(epoch, id, revision), entry, accountCurrent));
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return rows;
    }

    private static MailSubscriptionUserMark? ReadMailSubscriptionUserMark(SqliteDataReader reader)
    {
        MailSubscriptionTrackingState? state = null;
        if (reader.IsDBNull(32))
        {
            if (reader.GetString(33) != "null") throw InvalidMailSubscriptionRow();
        }
        else
        {
            if (reader.GetString(33) != "integer" || reader.GetInt64(32) is < 0 or > 4) throw InvalidMailSubscriptionRow();
            state = (MailSubscriptionTrackingState)reader.GetInt64(32);
        }
        string? Optional(int ordinal, int maximum)
        {
            if (!reader.IsDBNull(ordinal)) return LocalProfileStoredText(reader, ordinal, maximum);
            if (reader.GetString(ordinal + 1) != "null" || !reader.IsDBNull(ordinal + 2)) throw InvalidMailSubscriptionRow();
            return null;
        }
        var at = Optional(34, 132); var account = Optional(37, 4000); var epoch = Optional(40, 128);
        if (!MailSubscriptionCatalogueStorageFormat.TryCaptureStoredUserMark(state, at, account, epoch, out var mark))
            throw InvalidMailSubscriptionRow();
        return mark;
    }

    private static async Task<bool> HasOriginalMailSubscriptionListIdAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId, string listId, CancellationToken token) =>
        await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM selected_message_mime_list_evidence evidence
                WHERE evidence.message_id COLLATE BINARY = $message
                    AND evidence.observed_list_id COLLATE BINARY = $list);
            """, token, transaction, ("$message", messageId), ("$list", listId)).ConfigureAwait(false) == 1;

    private static MailSubscriptionEntryVersion CaptureMailSubscriptionVersion(MailSubscriptionEntryVersion expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!MailSubscriptionCatalogueStorageFormat.IsValidVersion(expected))
            throw new ArgumentException("Choose an exact saved-list version.", nameof(expected));
        return expected with { };
    }

    private static void RequireMailSubscriptionEpoch(string value)
    {
        // The original database epoch permits all-zero; account incarnations
        // and newly allocated row IDs have their distinct nonempty rule.
        if (!LocalArchiveGeneration.IsCanonical(value))
            throw new ArgumentException("The original saved-list database identity is unavailable.", nameof(value));
    }

    private static DateTimeOffset MailSubscriptionStoredInstant(string stored)
    {
        return MailSubscriptionCatalogueStorageFormat.TryParseStoredInstant(stored, out var instant)
            ? instant : throw InvalidMailSubscriptionRow();
    }

    private static InvalidDataException InvalidMailSubscriptionRow() =>
        new("A saved Mail Subscriptions row is invalid. Preserve the original database and refresh its scope.");
}
