using System.Buffers;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : ILocalJournalStore, ILocalJournalInitialMailSourceStore
{
    private const string JournalQueryPredicate = """
        WHERE (deleted_at_utc IS NOT NULL)=$deleted
          AND ($from IS NULL OR local_date >= $from COLLATE BINARY)
          AND ($through IS NULL OR local_date <= $through COLLATE BINARY)
          AND ($taskStore IS NULL OR EXISTS(
              SELECT 1 FROM journal_task_links task_link
              WHERE task_link.entry_id=journal_entries.id COLLATE BINARY
                AND task_link.task_store_incarnation=$taskStore COLLATE BINARY
                AND task_link.task_id=$taskId COLLATE BINARY
                AND task_link.task_incarnation=$taskIncarnation))
          AND ($calendarEpoch IS NULL OR EXISTS(
              SELECT 1 FROM journal_links calendar_link
              WHERE calendar_link.entry_id=journal_entries.id COLLATE BINARY
                AND calendar_link.kind=3
                AND calendar_link.source_database_epoch=$calendarEpoch COLLATE BINARY
                AND calendar_link.source_id=$calendarId COLLATE BINARY
                AND calendar_link.source_incarnation=$calendarIncarnation COLLATE BINARY))
          AND ($mailEpoch IS NULL OR EXISTS(
              SELECT 1 FROM journal_links mail_link
              WHERE mail_link.entry_id=journal_entries.id COLLATE BINARY
                AND mail_link.kind=2
                AND mail_link.source_database_epoch=$mailEpoch COLLATE BINARY
                AND mail_link.source_account_id=$mailAccountId COLLATE BINARY
                AND mail_link.source_account_incarnation=$mailAccountIncarnation COLLATE BINARY
                AND mail_link.source_id=$mailMessageId COLLATE BINARY
                AND mail_link.source_incarnation=$mailMessageIncarnation COLLATE BINARY))
          AND ($peerEpoch IS NULL OR EXISTS(
              SELECT 1 FROM journal_peer_links peer_link
              WHERE peer_link.entry_id=journal_entries.id COLLATE BINARY
                AND peer_link.kind IN (6,7)
                AND peer_link.source_database_epoch=$peerEpoch COLLATE BINARY
                AND peer_link.chat_namespace=$peerNamespace COLLATE BINARY
                AND peer_link.account_id=$peerAccountId COLLATE BINARY
                AND peer_link.account_incarnation=$peerAccountIncarnation COLLATE BINARY
                AND peer_link.conversation_id=$peerConversationId COLLATE BINARY
                AND peer_link.conversation_incarnation=$peerConversationIncarnation COLLATE BINARY))
        """;
    private const string JournalSearchPredicate = JournalQueryPredicate + "\n" +
        "AND ($search='' OR tapal_journal_contains_ordinal_nocase(title,body,$search))";

    public Task<JournalEntrySnapshot?> GetJournalEntryAsync(string entryId, CancellationToken cancellationToken)
    {
        LocalJournalInput.Identity(entryId);
        return RunJournalTransactionAsync(false, (connection, transaction, epoch, token) =>
            ReadJournalEntryInTransactionAsync(connection, transaction, epoch, entryId, token), cancellationToken);
    }

    public Task<JournalCreationObservation> ObserveJournalCreationAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft submittedDraft, CancellationToken cancellationToken) =>
        ObserveJournalCreationCoreAsync(expectedDatabaseEpoch, creationOperationId, submittedDraft, null, cancellationToken);

    public Task<JournalCreationObservation> ObserveJournalCreationWithInitialMailSourceAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft submittedDraft, JournalMailReference initialMailSource,
        CancellationToken cancellationToken) =>
        ObserveJournalCreationCoreAsync(expectedDatabaseEpoch, creationOperationId, submittedDraft,
            initialMailSource ?? throw new ArgumentNullException(nameof(initialMailSource)), cancellationToken);

    private Task<JournalCreationObservation> ObserveJournalCreationCoreAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft submittedDraft, JournalMailReference? initialMailSource,
        CancellationToken cancellationToken)
    {
        LocalJournalInput.Hex(expectedDatabaseEpoch);
        LocalJournalInput.Hex(creationOperationId);
        var input = LocalJournalInput.Capture(submittedDraft);
        var mail = initialMailSource is null ? null : (JournalMailReference)LocalJournalInput.Capture(initialMailSource);
        if (mail is not null && mail.DatabaseEpoch != expectedDatabaseEpoch)
            throw new ArgumentException("The initial Mail source belongs to another profile.", nameof(initialMailSource));
        var id = "journal-" + creationOperationId;
        var fingerprint = JournalCreationFingerprint(input, mail);
        return RunJournalTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            if (epoch != expectedDatabaseEpoch)
                return new JournalCreationObservation(epoch, creationOperationId, input,
                    JournalCreationReadDisposition.DifferentProfile, null) { InitialMailSource = mail };
            var current = await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, id, token);
            if (current is null)
                return new JournalCreationObservation(epoch, creationOperationId, input,
                    JournalCreationReadDisposition.Absent, null) { InitialMailSource = mail };
            var sameCreation = await MatchesJournalCreationInTransactionAsync(connection, transaction,
                id, creationOperationId, fingerprint, token);
            return new JournalCreationObservation(epoch, creationOperationId, input,
                sameCreation ? JournalCreationReadDisposition.ExactSubmissionPresent : JournalCreationReadDisposition.CreationConflict,
                sameCreation ? current : null) { InitialMailSource = mail };
        }, cancellationToken);
    }

    public Task<PageResult<JournalEntrySnapshot>> SearchJournalAsync(JournalQuery query, PageRequest page,
        CancellationToken cancellationToken) =>
        ProjectJournalRangePageAsync(ReadJournalRangeAsync(query, page, cancellationToken));

    private static async Task<PageResult<JournalEntrySnapshot>> ProjectJournalRangePageAsync(Task<JournalRangeObservation> read) =>
        (await read.ConfigureAwait(false)).Page;

    public Task<JournalRangeObservation> ReadJournalRangeAsync(JournalQuery query, PageRequest page,
        CancellationToken cancellationToken)
    {
        var input = LocalJournalInput.Capture(query);
        ArgumentNullException.ThrowIfNull(page);
        if (page.Offset < 0 || page.Limit is < 1 or > LocalJournalInput.MaximumPageSize)
            throw new ArgumentException("Choose a supported journal page.", nameof(page));
        var capturedPage = page with { };
        (string Name, object? Value)[] rangeParameters =
        [
            ("$deleted", input.DeletedOnly ? 1 : 0), ("$from", DateText(input.FromInclusive)),
            ("$through", DateText(input.ThroughInclusive)),
            ("$taskStore", input.LinkedTask?.TaskStoreIncarnationId),
            ("$taskId", input.LinkedTask?.TaskId), ("$taskIncarnation", input.LinkedTask?.Incarnation),
            ("$calendarEpoch", input.LinkedCalendar?.DatabaseEpoch),
            ("$calendarId", input.LinkedCalendar?.EventId), ("$calendarIncarnation", input.LinkedCalendar?.Incarnation),
            ("$mailEpoch", input.LinkedMail?.DatabaseEpoch), ("$mailAccountId", input.LinkedMail?.Source.AccountId),
            ("$mailAccountIncarnation", input.LinkedMail?.Source.AccountIncarnationId),
            ("$mailMessageId", input.LinkedMail?.Source.MessageId),
            ("$mailMessageIncarnation", input.LinkedMail?.Source.MessageLocalIncarnationToken),
            ("$peerEpoch", input.LinkedPeerConversation?.Source.Account.OriginalStoreEpoch),
            ("$peerNamespace", input.LinkedPeerConversation?.Source.Account.StoreNamespace),
            ("$peerAccountId", input.LinkedPeerConversation?.Source.Account.AccountId),
            ("$peerAccountIncarnation", input.LinkedPeerConversation?.Source.Account.Incarnation),
            ("$peerConversationId", input.LinkedPeerConversation?.Source.ConversationId),
            ("$peerConversationIncarnation", input.LinkedPeerConversation?.Source.Incarnation)
        ];
        (string Name, object? Value)[] searchParameters = [..rangeParameters, ("$search", input.SearchText)];
        return RunJournalTransactionAsync(false, async (connection, transaction, epoch, token) =>
        {
            // Reject corrupt candidate fields with native type/encoded-size metadata
            // before a managed SQL callback can materialize either stored text value.
            var invalid = await ScalarAsync<long>(connection, "SELECT EXISTS(SELECT 1 FROM journal_entries " +
                JournalQueryPredicate + "\n" + """
                AND (typeof(title)<>'text' OR length(CAST(title AS BLOB))>800 OR length(title)>200
                    OR typeof(body)<>'text' OR length(CAST(body AS BLOB))>262144 OR length(body)>65536));
                """, token, transaction, rangeParameters);
            if (invalid != 0) throw new InvalidDataException("A journal search field is invalid or too large.");
            var total = await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM journal_entries " + JournalSearchPredicate + ";",
                token, transaction, searchParameters);
            var ids = await ReadJournalIdsAsync(connection, transaction,
                "SELECT id, typeof(id), length(CAST(id AS BLOB)) FROM journal_entries " + JournalSearchPredicate + "\n" + """
                ORDER BY local_date DESC, created_at_utc DESC, id COLLATE BINARY
                LIMIT $limit OFFSET $offset;
                """, token, [..searchParameters, ("$limit", capturedPage.Limit + 1), ("$offset", capturedPage.Offset)]);
            var more = ids.Count > capturedPage.Limit;
            if (more) ids.RemoveAt(ids.Count - 1);
            var entries = new List<JournalEntrySnapshot>(ids.Count);
            foreach (var id in ids)
                entries.Add(await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, id, token)
                    ?? throw new InvalidDataException("A journal entry vanished within its read snapshot."));
            return new JournalRangeObservation(epoch, new PageResult<JournalEntrySnapshot>(Array.AsReadOnly(entries.ToArray()),
                capturedPage.Offset, capturedPage.Limit, total, more));
        }, cancellationToken);
    }

    public Task<JournalMutationResult> CreateJournalEntryAsync(string creationOperationId, JournalEntryDraft draft,
        CancellationToken cancellationToken) => CreateJournalEntryCoreAsync(null, creationOperationId, draft, cancellationToken);

    public Task<JournalMutationResult> CreateJournalEntryIfProfileCurrentAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft draft, CancellationToken cancellationToken)
    {
        LocalJournalInput.Hex(expectedDatabaseEpoch);
        return CreateJournalEntryCoreAsync(expectedDatabaseEpoch, creationOperationId, draft, cancellationToken);
    }

    public Task<JournalMutationResult> CreateJournalEntryWithInitialMailSourceIfProfileCurrentAsync(string expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft draft, JournalMailReference initialMailSource,
        CancellationToken cancellationToken)
    {
        LocalJournalInput.Hex(expectedDatabaseEpoch);
        return CreateJournalEntryCoreAsync(expectedDatabaseEpoch, creationOperationId, draft, cancellationToken,
            initialMailSource ?? throw new ArgumentNullException(nameof(initialMailSource)));
    }

    private Task<JournalMutationResult> CreateJournalEntryCoreAsync(string? expectedDatabaseEpoch,
        string creationOperationId, JournalEntryDraft draft,
        CancellationToken cancellationToken, JournalMailReference? initialMailSource = null)
    {
        LocalJournalInput.Hex(creationOperationId);
        var input = LocalJournalInput.Capture(draft);
        var mail = initialMailSource is null ? null : (JournalMailReference)LocalJournalInput.Capture(initialMailSource);
        if (mail is not null && mail.DatabaseEpoch != expectedDatabaseEpoch)
            throw new ArgumentException("The initial Mail source belongs to another profile.", nameof(initialMailSource));
        var id = "journal-" + creationOperationId;
        var fingerprint = JournalCreationFingerprint(input, mail);
        return RunJournalTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            if (expectedDatabaseEpoch is not null && epoch != expectedDatabaseEpoch)
                return new JournalMutationResult(JournalMutationDisposition.OriginalChanged, null);
            var existing = await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, id, token);
            if (existing is not null)
            {
                var sameCreation = await MatchesJournalCreationInTransactionAsync(connection, transaction,
                    id, creationOperationId, fingerprint, token);
                return new JournalMutationResult(sameCreation ? JournalMutationDisposition.Acknowledged :
                    JournalMutationDisposition.CreationConflict, sameCreation ? existing : null);
            }
            // Verify the captured account/message incarnation in this same original transaction.
            // A previously committed exact creation above remains observable even if Mail later disappeared.
            if (mail is not null && !await IsJournalSourceAvailableAsync(connection, transaction, epoch, mail, token))
                return new JournalMutationResult(JournalMutationDisposition.SourceUnavailable, null);
            var now = DateTimeOffset.UtcNow;
            var created = await CreateJournalRowInTransactionAsync(connection, transaction, epoch,
                creationOperationId, Guid.NewGuid().ToString("N"), input, now, now, null, fingerprint, token);
            if (mail is not null)
            {
                await WriteJournalSourceLinkInTransactionAsync(connection, transaction, created.Entry.Id,
                    Guid.NewGuid().ToString("N"), mail, token);
                created = await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, created.Entry.Id, token)
                    ?? throw new InvalidDataException("The note and its initial Mail link are unavailable in their original transaction.");
            }
            return new JournalMutationResult(JournalMutationDisposition.Acknowledged, created);
        }, cancellationToken);
    }

    // One original row creator. The caller owns the encompassing transaction;
    // this readback is provisional until that owner's known commit receipt.
    private static async Task<JournalEntrySnapshot> CreateJournalRowInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string epoch, string operation, string incarnation, JournalEntryDraft input,
        DateTimeOffset created, DateTimeOffset updated, DateTimeOffset? deleted, string fingerprint, CancellationToken token)
    {
        LocalJournalInput.Hex(operation); LocalJournalInput.Hex(incarnation);
        input = LocalJournalInput.Capture(input);
        var id = "journal-" + operation;
        _ = CaptureStoredJournalEntry(id, incarnation, 0, input.LocalDate, input.Title, input.Body, created, updated, deleted);
        await JournalWriteAsync(connection, transaction, """
            INSERT INTO journal_entries(id,incarnation,revision,local_date,title,body,
                created_at_utc,updated_at_utc,deleted_at_utc,creation_operation_id,creation_fingerprint)
            VALUES($id,$incarnation,0,$date,$title,$body,$created,$updated,$deleted,$operation,$fingerprint);
            """, token, ("$id", id), ("$incarnation", incarnation), ("$date", DateText(input.LocalDate)),
            ("$title", input.Title), ("$body", input.Body), ("$created", FormatInstant(created)),
            ("$updated", FormatInstant(updated)), ("$deleted", deleted is { } removed ? FormatInstant(removed) : null),
            ("$operation", operation), ("$fingerprint", fingerprint));
        return await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, id, token)
            ?? throw new InvalidDataException("The created journal row is unavailable in its original transaction.");
    }

    private static async Task<bool> MatchesJournalCreationInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string id, string creationOperationId, string fingerprint, CancellationToken token) =>
        await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM journal_entries WHERE id=$id COLLATE BINARY
                AND creation_operation_id=$operation COLLATE BINARY AND creation_fingerprint=$fingerprint COLLATE BINARY);
            """, token, transaction, ("$id", id), ("$operation", creationOperationId), ("$fingerprint", fingerprint)) == 1;

    private static string JournalCreationFingerprint(JournalEntryDraft input, JournalMailReference? initialMailSource = null)
    {
        // Same default serializer, property order and SHA256 as ordinary create.
        // The pinned original writer can request three times its six-unit
        // escaped char span, before committing the next value. Fund requests,
        // not just final JSON bytes, plus syntax and 4096-byte Grow headroom.
        // Default encoder/options and the anonymous property order stay exact.
        var source = initialMailSource is null ? null : (JournalMailReference)LocalJournalInput.Capture(initialMailSource);
        var sourceCapacity = source is null ? 0 : checked(18 * (source.DatabaseEpoch.Length + source.Source.AccountId.Length +
            source.Source.AccountIncarnationId.Length + source.Source.MessageId.Length + source.Source.MessageLocalIncarnationToken.Length) + 1024);
        using var bytes = new JournalFingerprintBuffer(checked(JournalFingerprintCapacity(input.Title.Length, input.Body.Length) + sourceCapacity));
        return JournalCreationFingerprint(input, bytes, source);
    }
    internal static string JournalCreationFingerprint(JournalEntryDraft input, JournalFingerprintBuffer bytes,
        JournalMailReference? initialMailSource = null)
    {
        input = LocalJournalInput.Capture(input);
        bytes.Reset();
        try
        {
            var date = DateText(input.LocalDate)!;
            using var writer = new Utf8JsonWriter(bytes);
            if (initialMailSource is null)
                JsonSerializer.Serialize(writer, new { date, title = input.Title, body = input.Body }); // exact old plain-entry bytes
            else
            {
                var mail = (JournalMailReference)LocalJournalInput.Capture(initialMailSource);
                JsonSerializer.Serialize(writer, new { date, title = input.Title, body = input.Body,
                    initialMailSource = new { databaseEpoch = mail.DatabaseEpoch, accountId = mail.Source.AccountId,
                        accountIncarnationId = mail.Source.AccountIncarnationId, messageId = mail.Source.MessageId,
                        messageLocalIncarnationToken = mail.Source.MessageLocalIncarnationToken } });
            }
            writer.Flush();
            return Convert.ToHexString(SHA256.HashData(bytes.Written)).ToLowerInvariant();
        }
        finally { bytes.Reset(); }
    }
    internal static int JournalFingerprintCapacity(int titleCharacters, int bodyCharacters) =>
        checked(18 * (titleCharacters + bodyCharacters + 10) + 256 + 4096);

    internal sealed class JournalFingerprintBuffer(int capacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[]? bytes = new byte[capacity];
        private int used;
        internal ReadOnlySpan<byte> Written => (bytes ?? throw new ObjectDisposedException(nameof(JournalFingerprintBuffer))).AsSpan(0, used);
        public void Advance(int count)
        { if (count < 0 || bytes is null || count > bytes.Length - used) throw new InvalidDataException("The bounded Journal fingerprint is too large."); used += count; }
        public Memory<byte> GetMemory(int sizeHint = 0)
        { Require(sizeHint); return bytes!.AsMemory(used); }
        public Span<byte> GetSpan(int sizeHint = 0)
        { Require(sizeHint); return bytes!.AsSpan(used); }
        private void Require(int hint)
        { if (hint < 0 || bytes is null || Math.Max(1, hint) > bytes.Length - used) throw new InvalidDataException("The bounded Journal fingerprint is too large."); }
        internal void Reset()
        { if (bytes is not { } original) throw new ObjectDisposedException(nameof(JournalFingerprintBuffer)); Array.Clear(original); used = 0; }
        public void Dispose()
        { if (bytes is { } original) { Array.Clear(original); bytes = null; used = 0; } }
    }

    public Task<JournalMutationResult> EditJournalEntryAsync(JournalEntryVersion expected, JournalEntryDraft draft,
        CancellationToken cancellationToken)
    {
        var original = LocalJournalInput.Capture(expected);
        var input = LocalJournalInput.Capture(draft);
        return MutateOriginalJournalAsync(original, async (connection, transaction, current, token) =>
        {
            if (current.Entry.DeletedAtUtc is not null) return false;
            await JournalWriteAsync(connection, transaction, """
                UPDATE journal_entries SET local_date=$date,title=$title,body=$body
                WHERE id=$id COLLATE BINARY;
                """, token, ("$date", DateText(input.LocalDate)), ("$title", input.Title),
                ("$body", input.Body), ("$id", original.EntryId));
            return true;
        }, cancellationToken);
    }

    public Task<JournalMutationResult> SetJournalEntryDeletedAsync(JournalEntryVersion expected, bool deleted,
        CancellationToken cancellationToken)
    {
        var original = LocalJournalInput.Capture(expected);
        return MutateOriginalJournalAsync(original, async (connection, transaction, current, token) =>
        {
            // Restore changes only this entry's deletion marker. It never restores a linked source.
            await JournalWriteAsync(connection, transaction,
                "UPDATE journal_entries SET deleted_at_utc=$deleted WHERE id=$id COLLATE BINARY;", token,
                ("$deleted", deleted ? FormatInstant(DateTimeOffset.UtcNow) : null), ("$id", original.EntryId));
            return true;
        }, cancellationToken);
    }

    public Task<JournalMutationResult> LinkJournalSourceAsync(JournalEntryVersion expected, JournalSourceReference source,
        CancellationToken cancellationToken)
    {
        var original = LocalJournalInput.Capture(expected);
        var target = LocalJournalInput.Capture(source);
        if (target is JournalTaskReference)
            throw new ArgumentException("Use the explicit Task relationship API and observe its original owner separately.", nameof(source));
        return LinkJournalCapturedSourceAsync(original,target,cancellationToken);
    }

    public Task<JournalMutationResult> LinkJournalTaskReferenceAsync(JournalEntryVersion expected,
        JournalTaskReference source, CancellationToken cancellationToken) =>
        LinkJournalCapturedSourceAsync(LocalJournalInput.Capture(expected),
            (JournalTaskReference)LocalJournalInput.Capture(source),cancellationToken);

    private Task<JournalMutationResult> LinkJournalCapturedSourceAsync(JournalEntryVersion original,
        JournalSourceReference target, CancellationToken cancellationToken) =>
        RunJournalTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var current = await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, original.EntryId, token);
            if (current is null || current.Version != original || current.Entry.DeletedAtUtc is not null)
                return new JournalMutationResult(JournalMutationDisposition.OriginalChanged, null);
            // Task availability belongs to a separate original owner. This API
            // stores only that exact historical relationship; it never certifies a Task.
            if (target is not JournalTaskReference && !await IsJournalSourceAvailableAsync(connection, transaction, epoch, target, token))
                return new JournalMutationResult(JournalMutationDisposition.SourceUnavailable, null);
            if (current.Links.Any(link => link.Source == target))
                return new JournalMutationResult(JournalMutationDisposition.Acknowledged, current);
            if (current.Links.Count >= LocalJournalInput.MaximumLinksPerEntry)
                throw new InvalidOperationException("This entry has reached its supported link limit. Unlink one source before adding another.");
            var linkId = Guid.NewGuid().ToString("N");
            if (target is JournalTaskReference task)
                await JournalWriteAsync(connection, transaction, """
                    INSERT INTO journal_task_links(id,entry_id,task_store_incarnation,task_id,task_incarnation)
                    VALUES($id,$entry,$store,$task,$incarnation);
                    """, token,("$id",linkId),("$entry",original.EntryId),
                    ("$store",task.Source.TaskStoreIncarnationId),("$task",task.Source.TaskId),("$incarnation",task.Source.Incarnation));
            else if (target is JournalPeerConversationReference or JournalPeerMessageReference)
                await WriteJournalPeerLinkAsync(connection, transaction, original.EntryId, linkId, target, token);
            else
            {
                await WriteJournalSourceLinkInTransactionAsync(connection, transaction, original.EntryId, linkId, target, token);
            }
            await AdvanceJournalRevisionAsync(connection, transaction, original.EntryId, token);
            return await JournalAcknowledgmentAsync(connection, transaction, epoch, original.EntryId, token);
        }, cancellationToken);

    // Same original INSERT used by explicit saved-note linking and initial Mail-note creation.
    // The caller retains the encompassing transaction, commit and complete physical cleanup.
    private static async Task WriteJournalSourceLinkInTransactionAsync(SqliteConnection connection,
        SqliteTransaction transaction, string entryId, string linkId, JournalSourceReference target, CancellationToken token)
    {
        var columns = JournalSourceColumns(target);
        await JournalWriteAsync(connection, transaction, """
            INSERT INTO journal_links(id,entry_id,kind,civil_date,source_database_epoch,source_id,
                source_incarnation,source_account_id,source_account_incarnation)
            VALUES($id,$entry,$kind,$date,$epoch,$source,$incarnation,$account,$accountIncarnation);
            """, token, ("$id",linkId), ("$entry",entryId),
            ("$kind",columns.Kind), ("$date",columns.Date), ("$epoch",columns.Epoch),
            ("$source",columns.Id), ("$incarnation",columns.Incarnation),
            ("$account",columns.Account), ("$accountIncarnation",columns.AccountIncarnation));
    }

    public Task<JournalMutationResult> UnlinkJournalSourceAsync(JournalEntryVersion expected, string linkId,
        CancellationToken cancellationToken)
    {
        var original = LocalJournalInput.Capture(expected);
        LocalJournalInput.Identity(linkId);
        return MutateOriginalJournalAsync(original, async (connection, transaction, current, token) =>
        {
            if (current.Entry.DeletedAtUtc is not null || !current.Links.Any(link => link.Id == linkId)) return false;
            var table = current.Links.Single(link => link.Id == linkId).Source switch
            {
                JournalTaskReference => "journal_task_links",
                JournalPeerConversationReference or JournalPeerMessageReference => "journal_peer_links",
                _ => "journal_links"
            };
            // The table is selected only from this closed typed source union.
            await JournalWriteAsync(connection, transaction,
                $"DELETE FROM {table} WHERE id=$id COLLATE BINARY AND entry_id=$entry COLLATE BINARY;", token,
                ("$id", linkId), ("$entry", original.EntryId));
            return true;
        }, cancellationToken);
    }

    public Task<JournalSourceObservation> ObserveJournalSourceAsync(JournalSourceReference source, CancellationToken cancellationToken)
    {
        var captured = LocalJournalInput.Capture(source);
        return RunJournalTransactionAsync(false, async (connection, transaction, epoch, token) =>
            new JournalSourceObservation(await IsJournalSourceAvailableAsync(connection, transaction, epoch, captured, token)
                ? JournalSourceDisposition.Available : JournalSourceDisposition.Unavailable, captured), cancellationToken);
    }

    private Task<JournalMutationResult> MutateOriginalJournalAsync(JournalEntryVersion original,
        Func<SqliteConnection, SqliteTransaction, JournalEntrySnapshot, CancellationToken, Task<bool>> effect,
        CancellationToken cancellationToken) => RunJournalTransactionAsync(true, async (connection, transaction, epoch, token) =>
        {
            var current = await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, original.EntryId, token);
            if (current is null || current.Version != original || !await effect(connection, transaction, current, token))
                return new JournalMutationResult(JournalMutationDisposition.OriginalChanged, null);
            await AdvanceJournalRevisionAsync(connection, transaction, original.EntryId, token);
            return await JournalAcknowledgmentAsync(connection, transaction, epoch, original.EntryId, token);
        }, cancellationToken);

    private Task<T> RunJournalTransactionAsync<T>(bool write,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> body, CancellationToken token) =>
        RunLocalProfileTransactionAsync(write, body, token, ConfigureJournalConnection,
            static (result, failures) => result is JournalMutationResult { Disposition: JournalMutationDisposition.Acknowledged } acknowledged
                ? new JournalAcknowledgedCleanupException(acknowledged, new AggregateException(failures)) : null,
            static failure => new JournalCommitUncertainException(failure),
            "The original profile identity is unavailable for the journal.");

    private static void ConfigureJournalConnection(SqliteConnection connection)
    {
        connection.CreateFunction<string?, string?, string?, bool>(
            "tapal_journal_contains_ordinal_nocase", static (title, body, needle) =>
            {
                if (title is null || body is null || needle is null)
                throw new InvalidDataException("A journal search value is unavailable.");
                // Reuse the one product input validator after native byte admission.
                // Ordinal matching includes Unicode casing without ambient culture.
                _ = LocalJournalInput.Capture(new JournalEntryDraft(DateOnly.MinValue, title, body));
                return title.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                body.Contains(needle, StringComparison.OrdinalIgnoreCase);
            }, isDeterministic: true);
    }

    private static Task AdvanceJournalRevisionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, CancellationToken token) => JournalWriteAsync(connection, transaction,
            "UPDATE journal_entries SET revision=revision+1,updated_at_utc=max(updated_at_utc,$now) WHERE id=$id COLLATE BINARY;", token,
            ("$now", FormatInstant(DateTimeOffset.UtcNow)), ("$id", id));

    private static async Task<JournalMutationResult> JournalAcknowledgmentAsync(SqliteConnection connection,
        SqliteTransaction transaction, string epoch, string id, CancellationToken token) =>
        new(JournalMutationDisposition.Acknowledged,
            await ReadJournalEntryInTransactionAsync(connection, transaction, epoch, id, token)
                ?? throw new InvalidDataException("The changed journal entry is unavailable in its own transaction."));

    private static string? DateText(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly JournalDate(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var result) ? result : throw new InvalidDataException("A stored journal date is invalid.");

    private static Task JournalWriteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken token, params (string Name, object? Value)[] values) =>
        WriteLocalProfileRowAsync(connection, transaction, sql,
            "The journal write did not affect its one original row.", token, values);

    private static async Task<List<string>> ReadJournalIdsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken token, params (string Name, object? Value)[] values)
    {
        SqliteCommand? command = null; SqliteDataReader? reader = null; Exception? first = null;
        var result = new List<string>();
        try
        {
            command = CreateCommand(connection, sql, transaction);
            foreach (var value in values) AddParameter(command, value.Name, value.Value);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token).ConfigureAwait(false));
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (reader.GetString(1) != "text" || reader.GetInt64(2) is < 1 or > 4_000)
                    throw new InvalidDataException("The stored journal identity is invalid.");
                var id = reader.GetString(0); LocalJournalInput.Identity(id); result.Add(id);
                if (result.Count > LocalJournalInput.MaximumPageSize + 1)
                    throw new InvalidDataException("The journal page exceeded its admitted size.");
            }
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (reader is not null) try { await RetireProfileSqlResourceAsync(reader).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }
}
